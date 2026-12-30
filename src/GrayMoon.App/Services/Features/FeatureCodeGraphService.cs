using System.Text.Json.Serialization;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using CodeGraphConfig = GrayMoon.App.Services.WorkspaceManifest.CodeGraphConfigFile;

namespace GrayMoon.App.Services.Features;

/// <summary>What the start of a Feature's CodeGraph index came to.</summary>
/// <param name="Outcome">The Worker's outcome, or one of the outcomes of <see cref="FeatureCodeGraphService"/>.</param>
/// <param name="Message">The detail of the outcome, or null.</param>
public sealed record CodeGraphIndexStart(string Outcome, string? Message = null);

/// <summary>
/// CodeGraph support for Features. <c>"codegraph"</c> in <c>graymoon.json</c> is the workspace-wide switch: true
/// maintains <c>codegraph.json</c> and the managed <c>.gitignore</c> entry, and Repair Feature starts an index.
/// Create Feature indexes by default (<see cref="ShouldIndexByDefaultAsync"/>) when the CodeGraph CLI is installed
/// and the switch is not an explicit <c>false</c>, including when the Workspace has no Workspace repository and no
/// definition. The New Feature dialog shows that default as its ticked checkbox; <c>gm_feature_create</c> always uses
/// it. Workspace settings indexes the Workspace folder itself when Use
/// CodeGraph is saved on and the Worker says an index is missing. Remove and Roll back always drop a Feature index
/// before any worktree goes, because a ticked box can leave one behind while the switch is off. Turning the switch
/// off does not delete an index. CodeGraph is optional for Feature create and repair: every failure is logged and
/// never fails that operation. Only an unreadable definition is told to the person too, as a warning of the result. The Workspace settings path reports the Worker's outcome.
/// </summary>
public sealed class FeatureCodeGraphService(
    IWorkspaceManifestService manifestService,
    IWorkerBridge workerBridge,
    IWorkspaceContextPathResolver pathResolver,
    IWorkspaceFeatureContextResolver contextResolver,
    ILogger<FeatureCodeGraphService> logger,
    HostInfoCache hostInfo)
{
    /// <summary>Outcome when the Workspace definition does not turn CodeGraph on; nothing was sent to the Worker.</summary>
    public const string Disabled = "Disabled";

    /// <summary>Outcome when the Worker could not be asked or did not answer.</summary>
    public const string Failed = "Failed";

    /// <summary>
    /// Outcome when <c>graymoon.json</c> of the Feature is there and cannot be read: nothing says which repositories the
    /// index has, so none is started.
    /// </summary>
    public const string DefinitionUnreadable = "DefinitionUnreadable";

    public const string Started = "Started";
    public const string AlreadyRunning = "AlreadyRunning";
    public const string AlreadyInitialized = "AlreadyInitialized";

    /// <summary>The Worker has a build to watch. An index that is already there does not open the overlay.</summary>
    public static bool ShouldWatch(string? outcome) => outcome is Started or AlreadyRunning;

    /// <summary>The tracked CodeGraph configuration in the Workspace repository, read through the Worker.</summary>
    private const string CodeGraphConfigPath = CodeGraphConfig.FilePath;

    /// <summary>
    /// Whether Create Feature indexes the new Feature root when nobody chose otherwise: the CodeGraph CLI is installed
    /// (the last host check) and the Workspace definition switch is not an explicit <c>false</c>. An absent switch
    /// counts as on, so a Workspace without a Workspace repository or definition is indexed too. A definition that is there and
    /// cannot be read does not: it may say <c>false</c>. The New Feature dialog
    /// offers its checkbox, ticked, exactly when this is true; <c>gm_feature_create</c> has no CodeGraph argument and
    /// uses this rule, so an agent gets what Create with the dialog's defaults gives.
    /// </summary>
    public async Task<bool> ShouldIndexByDefaultAsync(int workspaceId, CancellationToken cancellationToken = default)
    {
        var installedTask = hostInfo.GetAsync(workerBridge, refresh: false, cancellationToken);
        var setting = await manifestService.GetCodeGraphSettingAsync(workspaceId, cancellationToken);
        if (setting.IsUnknown)
            logger.LogWarning("No CodeGraph index by default for Workspace {WorkspaceId}: {Problem}", workspaceId, setting.SharedProblem);
        var installed = (await installedTask).Read?.IsCodeGraphInstalled == true;
        return installed && !setting.IsUnknown && setting.Effective.Value != false;
    }

    /// <summary>
    /// Whether the Workspace repository of the context (the special Workspace when null) has <c>codegraph.json</c>. A
    /// CodeGraph switch turned on for this computer only builds an index when it has, since the file is tracked and
    /// only the team action writes it. A read that fails counts as no.
    /// </summary>
    public async Task<bool> HasWorkspaceConfigAsync(
        int workspaceId,
        WorkspaceFeatureContextId? targetContextId = null,
        CancellationToken cancellationToken = default)
    {
        var contextId = targetContextId
            ?? await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        var args = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        if (args.WorkspaceRepositoryName is null)
            return false;

        var read = await GrayMoon.App.Services.WorkspaceManifest.WorkspaceRepositoryFileAccess.ReadAsync(
            workerBridge, args, CodeGraphConfigPath, cancellationToken);
        if (read.Error is not null)
            logger.LogWarning("Could not read codegraph.json of Workspace {WorkspaceId}: {Error}", workspaceId, read.Error);
        return read.Error is null && read.Found;
    }

    /// <summary>
    /// Writes <c>codegraph.json</c> in the Feature root, never in the main checkout, then asks the Worker to start indexing
    /// the Feature root. The outcome is the Worker's (<c>Started</c>, <c>AlreadyInitialized</c>, ...),
    /// <see cref="Disabled"/>, <see cref="Failed"/>, or <see cref="DefinitionUnreadable"/> with a message for the person
    /// and no index. Any other failure to write the file is logged, and the index starts with the list that is there. When <paramref name="honorDefinitionSwitch"/> is false, an
    /// explicit request (the New Feature checkbox) starts the index even though the definition switch is off or absent.
    /// </summary>
    public async Task<CodeGraphIndexStart> InitializeAsync(
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool honorDefinitionSwitch = true)
    {
        if (honorDefinitionSwitch && !await manifestService.IsCodeGraphEnabledAsync(workspaceId, cancellationToken))
            return new CodeGraphIndexStart(Disabled);

        progress?.Report(new OperationProgress("Starting CodeGraph index..."));

        // The Feature indexes its own codegraph.json, so it must list the repositories before init runs.
        var config = await manifestService.WriteCodeGraphConfigAsync(workspaceId, featureContextId, cancellationToken);
        if (!config.Success)
        {
            logger.LogWarning(
                "Could not write codegraph.json. WorkspaceId={WorkspaceId} ContextId={ContextId}: {Error}",
                workspaceId, featureContextId.Value, config.Error);
        }
        if (config.DefinitionProblem is { } problem)
        {
            // The message corner leaves out a text that says the Worker is not connected, and this one says more than that.
            var reason = MessageText.IsWorkerUnavailable(problem) ? "the Worker did not answer" : problem.Trim().TrimEnd('.');
            return new CodeGraphIndexStart(
                DefinitionUnreadable, $"The CodeGraph index was not started: graymoon.json of this Feature could not be read ({reason}).");
        }

        var targetRoot = await pathResolver.GetContextRootAsync(featureContextId, cancellationToken);

        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.InitCodeGraph,
            new { targetRoot },
            cancellationToken);
        var outcome = ReadOutcome(response, out var message);
        logger.LogInformation(
            "CodeGraph init for Feature root {TargetRoot}: {Outcome}. {Message}",
            targetRoot, outcome, message);
        return new CodeGraphIndexStart(outcome, message);
    }

    /// <summary>
    /// Streams the Feature root's index build (started by <see cref="InitializeAsync"/>) into the active overlay
    /// terminal until it ends. Each Worker call follows the build for a bounded time and says where to resume, so a
    /// long build never hits the App's command timeout. Cancelling stops only the watching; the build goes on. Returns
    /// the build's outcome (<c>Completed</c>, <c>Failed</c>, <c>Stopped</c>, <c>NotRunning</c>), <see cref="Disabled"/>
    /// or <see cref="Failed"/>.
    /// </summary>
    public async Task<string> WatchInitializeAsync(
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool honorDefinitionSwitch = true)
    {
        if (honorDefinitionSwitch && !await manifestService.IsCodeGraphEnabledAsync(workspaceId, cancellationToken))
            return Disabled;

        var root = await pathResolver.GetContextRootAsync(featureContextId, cancellationToken);
        var from = 0;
        // When no build was started the first answer is an immediate NotRunning, so this shows only for a moment.
        progress?.Report(new OperationProgress("Building CodeGraph index..."));
        while (true)
        {
            var response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.WatchCodeGraphInit,
                new { root, from },
                cancellationToken);
            if (!response.Success)
            {
                logger.LogWarning("Could not watch the CodeGraph index build in {Root}: {Error}", root, response.Error);
                return Failed;
            }

            var data = WorkerResponseJson.DeserializeWorkerResponse<CodeGraphWatchResponse>(response.Data);
            var outcome = string.IsNullOrWhiteSpace(data?.Outcome) ? Failed : data.Outcome;
            if (outcome != "Running")
            {
                if (outcome != "NotRunning")
                    logger.LogInformation("CodeGraph index build for Feature root {Root}: {Outcome}", root, outcome);
                return outcome;
            }

            from = data!.Next;
        }
    }

    /// <summary>
    /// Asks the Worker to remove the Feature root's index (stopping a build still running there). Returns the
    /// Worker's outcome (<c>Removed</c>, <c>NotInitialized</c>, ...) or <see cref="Failed"/>. Runs even when the
    /// definition switch is off: Create can start an index from the dialog without that switch, and a leftover index
    /// blocks removing the worktree. <c>NotInitialized</c> is the no-op when there is nothing to remove.
    /// </summary>
    public async Task<string> UninitializeAsync(
        int workspaceId,
        WorkspaceFeatureContextId featureContextId,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new OperationProgress("Removing CodeGraph index..."));

        var root = await pathResolver.GetContextRootAsync(featureContextId, cancellationToken);
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.UninitCodeGraph,
            new { root },
            cancellationToken);
        var outcome = ReadOutcome(response, out var message);
        if (outcome is "Removed" && !string.IsNullOrWhiteSpace(message))
            logger.LogWarning("CodeGraph uninit for Feature root {Root}: {Outcome}. {Message}", root, outcome, message);
        else if (outcome is "Removed" or "NotInitialized")
            logger.LogInformation("CodeGraph uninit for Feature root {Root}: {Outcome}", root, outcome);
        else
            logger.LogWarning("CodeGraph uninit for Feature root {Root}: {Outcome}. {Message}", root, outcome, message);
        return outcome;
    }

    /// <summary>
    /// Asks the Worker to start indexing the Workspace folder (the special context root). Does not inspect the
    /// folder itself and does not write <c>codegraph.json</c>; the caller syncs the definition first. Returns the
    /// Worker's outcome (<see cref="Started"/>, <see cref="AlreadyInitialized"/>, <see cref="AlreadyRunning"/>,
    /// <c>NotInstalled</c>, ...) or <see cref="Failed"/>.
    /// </summary>
    public async Task<string> InitializeWorkspaceAsync(
        int workspaceId,
        WorkspaceFeatureContextId? targetContextId = null,
        CancellationToken cancellationToken = default)
    {
        // Workspace settings opened from a Feature index that Feature's folder, not the Workspace folder.
        var contextId = targetContextId
            ?? await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        var targetRoot = await pathResolver.GetContextRootAsync(contextId, cancellationToken);
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.InitCodeGraph,
            new { targetRoot },
            cancellationToken);
        var outcome = ReadOutcome(response, out var message);
        logger.LogInformation(
            "CodeGraph init for Workspace root {TargetRoot}: {Outcome}. {Message}",
            targetRoot, outcome, message);
        return outcome;
    }

    /// <summary>
    /// Watches the Workspace folder's index build until it ends, or until <paramref name="cancellationToken"/> is
    /// cancelled. Cancelling stops only the watching. The definition switch must be on; otherwise this returns
    /// <see cref="Disabled"/> and sends nothing.
    /// </summary>
    public async Task<string> WatchWorkspaceAsync(
        int workspaceId,
        CancellationToken cancellationToken = default,
        IProgress<OperationProgress>? progress = null,
        WorkspaceFeatureContextId? targetContextId = null)
    {
        if (targetContextId is { } target)
        {
            // The switch was just saved in that context's own definition; the special Workspace's switch says
            // nothing about it.
            return await WatchInitializeAsync(workspaceId, target, progress, cancellationToken, honorDefinitionSwitch: false);
        }

        var contextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
        return await WatchInitializeAsync(workspaceId, contextId, progress, cancellationToken);
    }

    private static string ReadOutcome(WorkerCommandResponse response, out string? message)
    {
        if (!response.Success)
        {
            message = response.Error;
            return Failed;
        }

        var data = WorkerResponseJson.DeserializeWorkerResponse<CodeGraphWorkerResponse>(response.Data);
        message = data?.Message;
        return string.IsNullOrWhiteSpace(data?.Outcome) ? Failed : data.Outcome;
    }

    /// <summary>App-side shape of the Worker's WatchCodeGraphInit response.</summary>
    private sealed class CodeGraphWatchResponse
    {
        [JsonPropertyName("outcome")]
        public string? Outcome { get; set; }

        [JsonPropertyName("next")]
        public int Next { get; set; }
    }

    /// <summary>App-side shape of the Worker's InitCodeGraph / UninitCodeGraph responses.</summary>
    private sealed class CodeGraphWorkerResponse
    {
        [JsonPropertyName("outcome")]
        public string? Outcome { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }
}
