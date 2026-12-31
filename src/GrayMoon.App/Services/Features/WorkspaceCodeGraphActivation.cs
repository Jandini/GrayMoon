using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.WorkspaceManifest;
using GrayMoon.Common.Manifest;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// Saves the workspace-wide CodeGraph switch into <c>graymoon.json</c> and, when it is on, starts an index for the
/// Workspace folder. The App does not look in <c>.codegraph</c> itself: the Worker says whether a build is needed.
/// An index that is already there does not open the overlay. Unchecking the switch writes <c>false</c> and does not
/// delete an index. The files and the index are those of the context the settings were opened from: the special
/// Workspace from the Workspaces list, a Feature's own folder from that Feature.
/// </summary>
public sealed class WorkspaceCodeGraphActivation(
    IWorkspaceManifestService workspaceManifest,
    FeatureCodeGraphService codeGraph,
    IWorkspaceOperationLock operations,
    ILogger<WorkspaceCodeGraphActivation> logger)
{
    public const string OperationKind = "codegraph-init";

    private int _activeWorkspaceId;

    /// <summary>
    /// The Workspace whose index this circuit is starting or watching, or null. The Workspaces list has no
    /// Workspace id in its path, so its overlay finds the running operation through this, for a Workspace that
    /// was just added as well as for one that is edited.
    /// </summary>
    public int? ActiveWorkspaceId => Volatile.Read(ref _activeWorkspaceId) is > 0 and var id ? id : null;

    /// <summary>
    /// Use CodeGraph is stored in the Workspace definition. Add Workspace asks this before it creates anything,
    /// so a ticked box with no Workspace repository is refused while nothing has been created yet.
    /// </summary>
    public static string? MissingWorkspaceRepositoryMessage(bool offered, bool selected, int? workspaceRepositoryId) =>
        offered && selected && workspaceRepositoryId is null
            ? WorkspaceManifestService.CodeGraphNeedsWorkspaceRepositoryMessage
            : null;

    /// <summary>
    /// An absent switch left unchecked is not a request to write <c>false</c>. Checking it, or saving a switch the
    /// definition already sets, writes the checkbox.
    /// </summary>
    public static bool ShouldWrite(bool? storedSwitch, bool selected) =>
        selected || storedSwitch is not null;

    /// <summary>
    /// As <see cref="ShouldWrite(bool?, bool)"/>, for a save that may just have removed the Workspace repository:
    /// the switch read when the dialog opened then belongs to a definition the Workspace no longer has, so an
    /// unchecked box has nothing to write. A checked box is still written, and fails in the open.
    /// </summary>
    public static bool ShouldWrite(bool? storedSwitch, bool selected, bool hasWorkspaceRepository) =>
        selected || (hasWorkspaceRepository && storedSwitch is not null);

    /// <summary>
    /// True when this save removed the Workspace repository. The switch then goes with the definition: there is
    /// nothing to write and nothing to refuse, also when the box is still ticked from the stored value.
    /// </summary>
    public static bool RemovedWorkspaceRepository(int? repositoryIdBeforeSave, int? repositoryIdAfterSave) =>
        repositoryIdBeforeSave is not null && repositoryIdAfterSave is null;

    /// <summary>
    /// Writes the switch when <see cref="ShouldWrite"/> says so, syncs <c>.gitignore</c> and <c>codegraph.json</c>,
    /// then starts the Workspace index when the switch is on. Returns the message to show, or null when the save
    /// can close. A missing Workspace repository fails in the open: the flag is not pretended to be stored.
    /// <paramref name="buildOutput"/> is the tickbox below Use CodeGraph; it is not looked at when the switch is off.
    /// </summary>
    public async Task<string?> SaveAsync(
        int workspaceId,
        bool? storedSwitch,
        bool selected,
        string overlayKey,
        WorkspaceFeatureContextId? contextId = null,
        CancellationToken cancellationToken = default,
        bool hasWorkspaceRepository = true,
        bool forTeam = true,
        CodeGraphBuildOutputChoice? buildOutput = null)
    {
        if (!ShouldWrite(storedSwitch, selected, hasWorkspaceRepository))
            return null;

        // Opened from a context: that context's definition, .gitignore, codegraph.json and index. Opened from the
        // Workspaces list (null): the special Workspace's.
        var manifest = contextId is { } target ? workspaceManifest.ForContext(target) : workspaceManifest;
        if (!forTeam && hasWorkspaceRepository)
            return await SaveLocalAsync(manifest, workspaceId, selected, buildOutput, overlayKey, contextId, cancellationToken);

        bool? excludeBuildOutput = null;
        if (selected && buildOutput is not null)
        {
            var setting = await manifest.GetCodeGraphBuildOutputSettingAsync(workspaceId, cancellationToken);
            // Without the team's value it is not known whether this save would replace it.
            if (setting.SharedProblem is { } unreadable)
                return unreadable;
            if (buildOutput.ShowsAnotherValue(setting))
                return CodeGraphBuildOutputChoice.AnotherValueStored;
            excludeBuildOutput = buildOutput.ValueToStore(setting, forTeam: true);
        }

        var write = await manifest.SetCodeGraphEnabledAsync(workspaceId, selected, excludeBuildOutput, cancellationToken);
        if (!write.Success && write.Error == WorkspaceManifestService.DefinitionNotFoundMessage)
        {
            var created = await manifest.SyncDefinitionToDiskAsync(workspaceId, cancellationToken, keepCodeGraphExclude: !selected);
            if (created is not null)
                return created;

            write = await manifest.SetCodeGraphEnabledAsync(workspaceId, selected, excludeBuildOutput, cancellationToken);
        }

        if (!write.Success)
            return write.Error ?? WorkspaceManifestService.CodeGraphNeedsWorkspaceRepositoryMessage;

        // Before the sync, so codegraph.json gets what was saved for the team and not this computer's older choice.
        var overrideProblem = excludeBuildOutput is null
            ? null
            : await RemoveBuildOutputOverrideAsync(manifest, workspaceId, cancellationToken);

        var synced = await manifest.SyncDefinitionToDiskAsync(workspaceId, cancellationToken);
        if (synced is not null || overrideProblem is not null)
            return string.Join(" ", new[] { synced, overrideProblem }.Where(problem => problem is not null));

        if (!selected)
            return null;

        return await StartIndexAsync(workspaceId, overlayKey, contextId, cancellationToken);
    }

    private static async Task<string?> RemoveBuildOutputOverrideAsync(
        IWorkspaceManifestService manifest, int workspaceId, CancellationToken cancellationToken)
    {
        var setting = await manifest.GetCodeGraphBuildOutputSettingAsync(workspaceId, cancellationToken);
        if (setting.LocalProblem is { } unreadable)
            return unreadable;
        if (setting.Local is null)
            return null;

        var removed = await manifest.SetCodeGraphBuildOutputLocalAsync(workspaceId, null, cancellationToken);
        return removed.Success ? null : removed.Error ?? WorkspaceLocalSettings.NoWorkspaceRepositoryMessage;
    }

    internal const string SetupRequiredMessage =
        "CodeGraph is on for this computer, but the Workspace repository has no codegraph.json, so no index was built. Save for the team to create it.";

    /// <summary>
    /// This computer only: writes <c>codegraph</c> in graymoon.local.json (a choice equal to the shared value removes the
    /// override) and never touches graymoon.json, <c>.gitignore</c> or <c>include</c> in <c>codegraph.json</c>, which are
    /// tracked. The one exception is the build output setting: CodeGraph has no personal file, so the save brings the two
    /// patterns in step with the setting in an existing <c>codegraph.json</c>. When the result is on, the index is built only if the Workspace
    /// repository already has <c>codegraph.json</c>; otherwise setup by the team is required and that is reported. Turning it off does not delete an index.
    /// </summary>
    private async Task<string?> SaveLocalAsync(
        IWorkspaceManifestService manifest,
        int workspaceId,
        bool selected,
        CodeGraphBuildOutputChoice? buildOutput,
        string overlayKey,
        WorkspaceFeatureContextId? contextId,
        CancellationToken cancellationToken)
    {
        var setting = await workspaceManifest.GetCodeGraphSettingAsync(workspaceId, cancellationToken);
        // Without the team's value it is not known whether the choice is an override.
        if ((setting.LocalProblem ?? setting.SharedProblem) is { } problem)
            return problem;

        // Read before the first write, so a save that stops here stores nothing.
        WorkspaceSwitchSetting? buildOutputNow = null;
        if (selected && buildOutput is not null)
        {
            buildOutputNow = await manifest.GetCodeGraphBuildOutputSettingAsync(workspaceId, cancellationToken);
            if ((buildOutputNow.LocalProblem ?? buildOutputNow.SharedProblem) is { } unreadable)
                return unreadable;
            if (buildOutput.ShowsAnotherValue(buildOutputNow))
                return CodeGraphBuildOutputChoice.AnotherValueStored;
        }

        // An absent shared switch reads as an unticked box, so unticking it here is no override either.
        bool? local = selected == (setting.Shared ?? false) ? null : selected;
        var write = await workspaceManifest.SetCodeGraphLocalAsync(workspaceId, local, cancellationToken);
        if (!write.Success)
            return write.Error ?? WorkspaceLocalSettings.NoWorkspaceRepositoryMessage;

        if (!selected)
            return null;

        if (buildOutput is not null && buildOutputNow is not null
            && await SaveBuildOutputLocalAsync(manifest, workspaceId, buildOutput, buildOutputNow, cancellationToken) is { } buildOutputProblem)
            return buildOutputProblem;

        if (!await codeGraph.HasWorkspaceConfigAsync(workspaceId, contextId, cancellationToken))
            return SetupRequiredMessage;

        return await StartIndexAsync(workspaceId, overlayKey, contextId, cancellationToken);
    }

    /// <summary>
    /// The team value is the one of the checkout the settings were opened from. No team value is not the same as false:
    /// false removes the patterns, no value leaves them. The patterns follow also when nobody touched the tickbox, so a save
    /// after a failed write repairs them.
    /// </summary>
    private static async Task<string?> SaveBuildOutputLocalAsync(
        IWorkspaceManifestService manifest,
        int workspaceId,
        CodeGraphBuildOutputChoice buildOutput,
        WorkspaceSwitchSetting setting,
        CancellationToken cancellationToken)
    {
        if (buildOutput.ValueToStore(setting, forTeam: false) is { } exclude)
        {
            bool? local = setting.Shared == exclude ? null : exclude;
            var write = await manifest.SetCodeGraphBuildOutputLocalAsync(workspaceId, local, cancellationToken);
            if (!write.Success)
                return write.Error ?? WorkspaceLocalSettings.NoWorkspaceRepositoryMessage;
        }

        var changed = await manifest.WriteCodeGraphBuildOutputAsync(workspaceId, cancellationToken);
        return changed.Success ? null : changed.Error ?? "codegraph.json could not be changed.";
    }

    /// <summary>
    /// Sends <c>InitCodeGraph</c> for the Workspace folder. <see cref="FeatureCodeGraphService.AlreadyInitialized"/>
    /// returns without a watch. <see cref="FeatureCodeGraphService.Started"/> and
    /// <see cref="FeatureCodeGraphService.AlreadyRunning"/> are watched under the structural lock, and the overlay
    /// offers Background. Any other outcome is a failure.
    /// </summary>
    public async Task<string?> StartIndexAsync(
        int workspaceId,
        string overlayKey,
        WorkspaceFeatureContextId? contextId = null,
        CancellationToken cancellationToken = default)
    {
        string outcome;
        try
        {
            outcome = await codeGraph.InitializeWorkspaceAsync(workspaceId, contextId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CodeGraph init failed. WorkspaceId={WorkspaceId}", workspaceId);
            return ex.Message;
        }

        if (!FeatureCodeGraphService.ShouldWatch(outcome))
            return outcome == FeatureCodeGraphService.AlreadyInitialized ? null : Describe(outcome);

        Volatile.Write(ref _activeWorkspaceId, workspaceId);
        try
        {
            return await WatchIndexAsync(workspaceId, overlayKey, contextId, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _activeWorkspaceId, 0);
        }
    }

    private async Task<string?> WatchIndexAsync(
        int workspaceId,
        string overlayKey,
        WorkspaceFeatureContextId? contextId,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = operations.TryStartStructural(
            workspaceId,
            OperationKind,
            overlayKey,
            "Building the CodeGraph index...",
            async (op, ct) =>
            {
                try
                {
                    string? watched = null;
                    var backgrounded = false;
                    await op.RunBackgroundableAsync(async background =>
                    {
                        using var watch = CancellationTokenSource.CreateLinkedTokenSource(background, ct);
                        try
                        {
                            watched = await codeGraph.WatchWorkspaceAsync(workspaceId, watch.Token, targetContextId: contextId);
                        }
                        catch (OperationCanceledException) when (background.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            backgrounded = true;
                        }
                    });

                    tcs.TrySetResult(backgrounded || IsQuietEnd(watched) ? null : DescribeWatch(watched));
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Watching the Workspace CodeGraph index failed. WorkspaceId={WorkspaceId}", workspaceId);
                    tcs.TrySetResult(ex.Message);
                    throw;
                }
            },
            out var operation);

        if (!started)
            return $"A workspace operation is already running ({operation.DisplayMessage}).";

        var result = await tcs.Task.WaitAsync(cancellationToken);
        // The lock is free and the operation has its final state before the caller goes on, so what the caller
        // does next (close the dialog, ask whether a job is still running) does not see this one as running.
        await operation.WhenCompleted.WaitAsync(cancellationToken);
        return result;
    }

    private static bool IsQuietEnd(string? outcome) =>
        outcome is "Completed" or "Stopped" or "NotRunning";

    /// <summary>The build was started; an outcome here is how the build ended, not a failure to start it.</summary>
    private static string DescribeWatch(string? outcome) => outcome switch
    {
        FeatureCodeGraphService.Disabled => Describe(outcome),
        null or "" or FeatureCodeGraphService.Failed => "The CodeGraph index build failed.",
        _ => $"The CodeGraph index build did not finish ({outcome}).",
    };

    private static string Describe(string? outcome) => outcome switch
    {
        "NotInstalled" => "CodeGraph is not installed.",
        "TargetMissing" => "The Workspace folder was not found, so the CodeGraph index was not started.",
        FeatureCodeGraphService.Disabled => "CodeGraph is turned off in the Workspace definition, so the index was not started.",
        null or "" or FeatureCodeGraphService.Failed => "The CodeGraph index could not be started.",
        _ => $"The CodeGraph index was not started ({outcome}).",
    };
}
